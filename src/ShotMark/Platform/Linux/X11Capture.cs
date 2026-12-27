using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using ShotMark.Services;
using static ShotMark.Platform.Linux.X11Native;

namespace ShotMark.Platform.Linux
{
    /// <summary>Screen grabbing: MIT-SHM when the server shares memory with us, plain XGetImage otherwise.</summary>
    internal sealed unsafe partial class X11Session
    {
        private const int IPC_CREAT = 0x200;
        private const int IPC_RMID = 0;

        private XImage* _shmImage;
        private XShmSegmentInfo* _shmInfo;
        private int _shmWidth, _shmHeight;
        private bool _shmBroken;
        private bool? _xfixes;

        /// <summary>Opaque BGRA of a root-window area. Parts outside the X screen come back black.</summary>
        public byte[] Capture(PixelRect area, bool includeCursor)
        {
            int width = area.Width, height = area.Height;
            if (width <= 0 || height <= 0) return Array.Empty<byte>();
            var result = new byte[width * height * 4];

            lock (Gate)
            {
                XGetWindowAttributes(Display, Root, out var rootAttrs);
                var clip = area.Intersect(new PixelRect(0, 0, rootAttrs.width, rootAttrs.height));
                bool partial = clip.Width != width || clip.Height != height;
                if (partial) MemoryMarshal.Cast<byte, uint>(result.AsSpan()).Fill(0xFF000000);

                if (clip.Width > 0 && clip.Height > 0)
                {
                    fixed (byte* dst = result)
                    {
                        int dx = clip.X - area.X, dy = clip.Y - area.Y;
                        if (!GrabShm(clip, dst, width, dx, dy)) GrabPlain(clip, dst, width, dx, dy);
                        if (includeCursor) DrawCursor(dst, area);
                    }
                }
            }
            return result;
        }

        private bool GrabShm(PixelRect clip, byte* dst, int dstWidth, int dx, int dy)
        {
            if (!EnsureShm(clip.Width, clip.Height)) return false;
            X11Errors.Clear();
            if (XShmGetImage(Display, Root, _shmImage, clip.X, clip.Y, AllPlanes) == 0 || X11Errors.LastError != 0) return false;
            Convert(_shmImage, dst, dstWidth, dx, dy);
            return true;
        }

        private void GrabPlain(PixelRect clip, byte* dst, int dstWidth, int dx, int dy)
        {
            X11Errors.Clear();
            XImage* image = XGetImage(Display, Root, clip.X, clip.Y, (uint)clip.Width, (uint)clip.Height, AllPlanes, ZPixmap);
            if (image == null) throw new InvalidOperationException($"XGetImage falhou (erro {X11Errors.LastError}).");
            try
            {
                Convert(image, dst, dstWidth, dx, dy);
            }
            finally
            {
                XDestroyImage(image);
            }
        }

        /// <summary>One shared segment is kept for the last size asked (the recorder asks the same size every frame).</summary>
        private bool EnsureShm(int width, int height)
        {
            if (_shmBroken) return false;
            if (_shmImage != null && _shmWidth == width && _shmHeight == height) return true;
            ReleaseShm();
            try
            {
                if (XShmQueryExtension(Display) == 0)
                {
                    _shmBroken = true;
                    return false;
                }

                _shmInfo = (XShmSegmentInfo*)NativeMemory.AllocZeroed((nuint)sizeof(XShmSegmentInfo));
                _shmImage = XShmCreateImage(Display, XDefaultVisual(Display, _screen), (uint)XDefaultDepth(Display, _screen),
                    ZPixmap, IntPtr.Zero, _shmInfo, (uint)width, (uint)height);
                if (_shmImage == null) throw new InvalidOperationException("XShmCreateImage");

                nuint size = (nuint)_shmImage->bytes_per_line * (nuint)_shmImage->height;
                int id = shmget(0, size, IPC_CREAT | 0x180 /* 0600 */);
                if (id < 0) throw new InvalidOperationException("shmget");
                IntPtr address = shmat(id, IntPtr.Zero, 0);
                if (address == new IntPtr(-1))
                {
                    shmctl(id, IPC_RMID, IntPtr.Zero);
                    throw new InvalidOperationException("shmat");
                }
                _shmInfo->shmid = id;
                _shmInfo->shmaddr = address;
                _shmInfo->readOnly = 0;
                _shmImage->data = (byte*)address;

                X11Errors.Install();
                XSync(Display, 0);
                X11Errors.Clear();
                XShmAttach(Display, _shmInfo);
                XSync(Display, 0);
                // Marked for removal right away: the segment goes away when both sides detach, even after a crash.
                shmctl(id, IPC_RMID, IntPtr.Zero);
                if (X11Errors.LastError != 0) throw new InvalidOperationException("XShmAttach"); // e.g. a remote X server

                _shmWidth = width;
                _shmHeight = height;
                return true;
            }
            catch (Exception ex)
            {
                Log.Info("MIT-SHM indisponível (" + ex.Message + "): captura por XGetImage.");
                ReleaseShm(attached: false);
                _shmBroken = true;
                return false;
            }
        }

        private void ReleaseShm(bool attached = true)
        {
            if (_shmInfo != null)
            {
                if (attached && _shmImage != null && _shmWidth > 0) XShmDetach(Display, _shmInfo);
                if (_shmInfo->shmaddr != IntPtr.Zero) shmdt(_shmInfo->shmaddr);
            }
            if (_shmImage != null)
            {
                _shmImage->data = null; // the pixels live in the segment, not in memory XDestroyImage may free
                XDestroyImage(_shmImage);
            }
            if (_shmInfo != null) NativeMemory.Free(_shmInfo);
            _shmImage = null;
            _shmInfo = null;
            _shmWidth = _shmHeight = 0;
        }

        /// <summary>Copies an XImage into the BGRA destination at (dx, dy), forcing alpha to 255.</summary>
        private static void Convert(XImage* image, byte* dst, int dstWidth, int dx, int dy)
        {
            int w = image->width, h = image->height;
            bool bgrx = image->bits_per_pixel == 32 && image->byte_order == 0
                        && image->red_mask == 0xFF0000 && image->green_mask == 0xFF00 && image->blue_mask == 0xFF;
            if (bgrx)
            {
                var alpha = new Vector<uint>(0xFF000000);
                int step = Vector<uint>.Count;
                for (int y = 0; y < h; y++)
                {
                    var src = new ReadOnlySpan<uint>(image->data + (long)y * image->bytes_per_line, w);
                    var row = new Span<uint>(dst + ((long)(y + dy) * dstWidth + dx) * 4, w);
                    int x = 0;
                    for (; x <= w - step; x += step)
                        (new Vector<uint>(src.Slice(x)) | alpha).CopyTo(row.Slice(x));
                    for (; x < w; x++) row[x] = src[x] | 0xFF000000;
                }
                return;
            }

            // Uncommon visuals (16-bit, RGB order, big-endian servers): go through the channel masks.
            int bytes = image->bits_per_pixel / 8;
            if (bytes < 2 || bytes > 4) return;
            Channel(image->red_mask, out int rs, out int rb);
            Channel(image->green_mask, out int gs, out int gb);
            Channel(image->blue_mask, out int bs, out int bb);
            bool msb = image->byte_order != 0;
            for (int y = 0; y < h; y++)
            {
                byte* src = image->data + (long)y * image->bytes_per_line;
                byte* row = dst + ((long)(y + dy) * dstWidth + dx) * 4;
                for (int x = 0; x < w; x++, src += bytes, row += 4)
                {
                    uint pixel = 0;
                    for (int i = 0; i < bytes; i++)
                        pixel |= (uint)src[i] << (msb ? (bytes - 1 - i) * 8 : i * 8);
                    row[0] = Scale(pixel, image->blue_mask, bs, bb);
                    row[1] = Scale(pixel, image->green_mask, gs, gb);
                    row[2] = Scale(pixel, image->red_mask, rs, rb);
                    row[3] = 255;
                }
            }
        }

        private static void Channel(nuint mask, out int shift, out int bits)
        {
            shift = 0;
            bits = 0;
            if (mask == 0) return;
            while (((mask >> shift) & 1) == 0) shift++;
            while (((mask >> (shift + bits)) & 1) != 0) bits++;
        }

        private static byte Scale(uint pixel, nuint mask, int shift, int bits)
        {
            if (bits == 0) return 0;
            uint value = (pixel & (uint)mask) >> shift;
            return bits >= 8 ? (byte)(value >> (bits - 8)) : (byte)(value * 255 / ((1u << bits) - 1));
        }

        /// <summary>Blends the pointer image (premultiplied ARGB from XFixes) at its hotspot-corrected position.</summary>
        private void DrawCursor(byte* dst, PixelRect area)
        {
            try
            {
                _xfixes ??= XFixesQueryExtension(Display, out _, out _) != 0 && QueryFixesVersion();
                if (_xfixes != true) return;

                XFixesCursorImage* cursor = XFixesGetCursorImage(Display);
                if (cursor == null) return;
                int left = cursor->x - cursor->xhot - area.X, top = cursor->y - cursor->yhot - area.Y;
                for (int cy = 0; cy < cursor->height; cy++)
                {
                    int y = top + cy;
                    if (y < 0 || y >= area.Height) continue;
                    for (int cx = 0; cx < cursor->width; cx++)
                    {
                        int x = left + cx;
                        if (x < 0 || x >= area.Width) continue;
                        uint argb = (uint)cursor->pixels[cy * cursor->width + cx];
                        uint a = argb >> 24;
                        if (a == 0) continue;
                        byte* p = dst + ((long)y * area.Width + x) * 4;
                        uint inv = 255 - a;
                        p[0] = (byte)Math.Min(255u, (argb & 0xFF) + p[0] * inv / 255);
                        p[1] = (byte)Math.Min(255u, ((argb >> 8) & 0xFF) + p[1] * inv / 255);
                        p[2] = (byte)Math.Min(255u, ((argb >> 16) & 0xFF) + p[2] * inv / 255);
                    }
                }
                XFree((IntPtr)cursor);
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                _xfixes = false;
                Log.Info("XFixes indisponível (libXfixes): o cursor não aparece nas capturas.");
            }
        }

        private bool QueryFixesVersion()
        {
            int major = 5, minor = 0;
            return XFixesQueryVersion(Display, ref major, ref minor) != 0 && major >= 1;
        }
    }
}
