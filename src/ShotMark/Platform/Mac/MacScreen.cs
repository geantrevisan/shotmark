using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Threading;
using ShotMark.Core;
using ShotMark.Services;

namespace ShotMark.Platform.Mac
{
    // COORDINATE MODEL (the only place where points and pixels are converted)
    //
    // macOS positions everything in "points" in one global space whose origin is the top-left corner of
    // the main display (CoreGraphics, Accessibility, CGEvent); AppKit uses the same space with the Y axis
    // flipped (origin at the bottom-left of the main display). Each display has its own backing scale
    // (1 or 2 device pixels per point).
    //
    // IPlatform wants a single physical-pixel space with a top-left origin. It is defined here as
    //
    //     pixel = point * S        S = the largest backing scale among the active displays
    //
    // so the mapping is one linear, invertible function for the whole desktop: monitors that touch in
    // points touch in pixels, nothing overlaps and every method converts the same way. With one display,
    // or several displays of equal scale (the usual cases), this is exactly the native pixel grid.
    // Approximation for mixed setups (Retina notebook + 1x external monitor): the 1x display is described
    // with S times its real pixel count and its captures are pixel-doubled (no detail is lost; multiplying
    // each display by its own scale instead would make the monitors overlap in pixel space).
    // MonitorInfo.Scale is S for every monitor, i.e. "pixels of this space per point".
    internal sealed class MacDisplays
    {
        internal readonly struct Display
        {
            public Display(uint id, CGRect points, double nativeScale, bool primary)
            {
                Id = id;
                Points = points;
                NativeScale = nativeScale;
                Primary = primary;
            }

            public uint Id { get; }
            /// <summary>Global CoreGraphics points, top-left origin.</summary>
            public CGRect Points { get; }
            public double NativeScale { get; }
            public bool Primary { get; }
        }

        public Display[] Displays { get; private set; } = Array.Empty<Display>();
        /// <summary>S: pixels per point of the IPlatform pixel space.</summary>
        public double Scale { get; private set; } = 1;
        /// <summary>Height of the main display in points; flips between CoreGraphics and AppKit coordinates.</summary>
        public double PrimaryHeight { get; private set; }

        private static readonly object Gate = new object();
        private static MacDisplays? _cached;
        private static long _cachedAt;

        /// <summary>The current display layout (refreshed at most once per second).</summary>
        public static MacDisplays Current
        {
            get
            {
                lock (Gate)
                {
                    long now = Environment.TickCount64;
                    if (_cached == null || now - _cachedAt > 1000)
                    {
                        _cached = Query();
                        _cachedAt = now;
                    }
                    return _cached;
                }
            }
        }

        private static MacDisplays Query()
        {
            var result = new MacDisplays();
            try
            {
                var ids = new uint[32];
                if (CF.CGGetActiveDisplayList((uint)ids.Length, ids, out uint count) != 0) count = 0;
                uint main = CF.CGMainDisplayID();
                var list = new List<Display>();
                double max = 1;
                for (int i = 0; i < count && i < ids.Length; i++)
                {
                    CGRect bounds = CF.CGDisplayBounds(ids[i]);
                    if (bounds.Width <= 0 || bounds.Height <= 0) continue;
                    double scale = NativeScale(ids[i]);
                    max = Math.Max(max, scale);
                    list.Add(new Display(ids[i], bounds, scale, ids[i] == main));
                }
                if (list.Count == 0)
                {
                    CGRect bounds = CF.CGDisplayBounds(main);
                    if (bounds.Width > 0 && bounds.Height > 0) list.Add(new Display(main, bounds, NativeScale(main), true));
                }
                // The primary monitor first, as the rest of the app expects.
                list.Sort((a, b) => b.Primary.CompareTo(a.Primary));
                result.Displays = list.ToArray();
                result.Scale = max;
                result.PrimaryHeight = CF.CGDisplayBounds(main).Height;
            }
            catch (Exception ex)
            {
                Log.Error("Listar monitores (macOS)", ex);
            }
            return result;
        }

        private static double NativeScale(uint display)
        {
            IntPtr mode = CF.CGDisplayCopyDisplayMode(display);
            if (mode == IntPtr.Zero) return 1;
            try
            {
                double pixels = CF.CGDisplayModeGetPixelWidth(mode);
                double points = CF.CGDisplayModeGetWidth(mode);
                if (pixels <= 0 || points <= 0) return 1;
                double scale = pixels / points;
                // Backing scales are whole numbers (1x, 2x, 3x); anything else is a reporting artefact.
                return Math.Clamp(Math.Round(scale), 1, 4);
            }
            finally
            {
                CF.CGDisplayModeRelease(mode);
            }
        }

        // ---- the mapping ----

        public PixelRect ToPixels(CGRect points)
        {
            int left = (int)Math.Round(points.X * Scale);
            int top = (int)Math.Round(points.Y * Scale);
            int right = (int)Math.Round(points.Right * Scale);
            int bottom = (int)Math.Round(points.Bottom * Scale);
            return new PixelRect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
        }

        public PixelPoint ToPixels(CGPoint point) =>
            new PixelPoint((int)Math.Round(point.X * Scale), (int)Math.Round(point.Y * Scale));

        public CGRect ToPoints(PixelRect pixels) =>
            new CGRect(pixels.X / Scale, pixels.Y / Scale, pixels.Width / Scale, pixels.Height / Scale);

        public CGPoint ToPoints(double pixelX, double pixelY) => new CGPoint(pixelX / Scale, pixelY / Scale);

        /// <summary>CoreGraphics rectangle (top-left origin) to/from an AppKit rectangle (bottom-left origin): the flip is its own inverse.</summary>
        public CGRect FlipY(CGRect rect) => new CGRect(rect.X, PrimaryHeight - rect.Bottom, rect.Width, rect.Height);

        public PixelRect VirtualScreen
        {
            get
            {
                if (Displays.Length == 0) return new PixelRect(0, 0, 1, 1);
                PixelRect all = ToPixels(Displays[0].Points);
                for (int i = 1; i < Displays.Length; i++) all = all.Union(ToPixels(Displays[i].Points));
                return all;
            }
        }

        // ---- work areas (NSScreen.visibleFrame) ----

        private static readonly Dictionary<uint, CGRect> WorkAreas = new Dictionary<uint, CGRect>();
        private const double MenuBarHeight = 25;

        public List<MonitorInfo> Monitors()
        {
            RefreshWorkAreas();
            var list = new List<MonitorInfo>();
            foreach (var d in Displays)
            {
                CGRect work;
                bool known;
                lock (WorkAreas) known = WorkAreas.TryGetValue(d.Id, out work);
                if (!known || work.Width <= 0 || work.Height <= 0 || work.X < d.Points.X - 1 || work.Right > d.Points.Right + 1)
                    work = new CGRect(d.Points.X, d.Points.Y + MenuBarHeight, d.Points.Width, Math.Max(1, d.Points.Height - MenuBarHeight));
                list.Add(new MonitorInfo(ToPixels(d.Points), ToPixels(work), Scale, d.Primary));
            }
            return list;
        }

        /// <summary>NSScreen is AppKit: only touched on the UI thread; other threads use the last known values.</summary>
        private void RefreshWorkAreas()
        {
            if (!Dispatcher.UIThread.CheckAccess()) return;
            try
            {
                using var pool = ObjC.Pool.Create();
                IntPtr cls = ObjC.Class("NSScreen");
                if (cls == IntPtr.Zero) return;
                IntPtr screens = ObjC.Send(cls, ObjC.Sel("screens"));
                if (screens == IntPtr.Zero) return;
                nint count = ObjC.GetInt(screens, ObjC.Sel("count"));
                IntPtr key = CF.Str("NSScreenNumber");
                try
                {
                    for (nint i = 0; i < count; i++)
                    {
                        IntPtr screen = ObjC.SendInt(screens, ObjC.Sel("objectAtIndex:"), i);
                        if (screen == IntPtr.Zero) continue;
                        IntPtr description = ObjC.Send(screen, ObjC.Sel("deviceDescription"));
                        if (description == IntPtr.Zero) continue;
                        IntPtr number = ObjC.Send(description, ObjC.Sel("objectForKey:"), key);
                        if (number == IntPtr.Zero) continue;
                        uint id = (uint)ObjC.GetInt32(number, ObjC.Sel("unsignedIntValue"));
                        CGRect visible = ObjC.GetRect(screen, ObjC.Sel("visibleFrame"));
                        lock (WorkAreas) WorkAreas[id] = FlipY(visible);
                    }
                }
                finally
                {
                    CF.Release(key);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Área de trabalho dos monitores (macOS)", ex);
            }
        }
    }

    /// <summary>One entry of the window server's list.</summary>
    internal readonly struct MacWindow
    {
        public MacWindow(uint id, int pid, int layer, double alpha, string name, string owner, CGRect bounds)
        {
            Id = id;
            Pid = pid;
            Layer = layer;
            Alpha = alpha;
            Name = name;
            Owner = owner;
            Bounds = bounds;
        }

        public uint Id { get; }
        public int Pid { get; }
        public int Layer { get; }
        public double Alpha { get; }
        /// <summary>Empty when untitled, or when Screen Recording is not granted (macOS hides other apps' titles).</summary>
        public string Name { get; }
        public string Owner { get; }
        /// <summary>Global points, top-left origin.</summary>
        public CGRect Bounds { get; }
    }

    internal static unsafe class MacScreen
    {
        // ---- window list ----

        /// <summary>On-screen windows, front to back (every layer; callers filter).</summary>
        public static List<MacWindow> OnScreenWindows() =>
            Windows(CF.kCGWindowListOptionOnScreenOnly | CF.kCGWindowListExcludeDesktopElements, 0);

        public static MacWindow? WindowById(uint id)
        {
            if (id == 0) return null;
            var list = Windows(CF.kCGWindowListOptionIncludingWindow, id);
            foreach (var w in list)
                if (w.Id == id) return w;
            return null;
        }

        private static List<MacWindow> Windows(uint option, uint relativeTo)
        {
            var result = new List<MacWindow>();
            IntPtr array = IntPtr.Zero;
            // The exported kCGWindow* constants are CFStrings holding their own names; dictionaries compare keys by value.
            IntPtr kNumber = CF.Str("kCGWindowNumber"), kLayer = CF.Str("kCGWindowLayer"), kPid = CF.Str("kCGWindowOwnerPID"),
                   kAlpha = CF.Str("kCGWindowAlpha"), kName = CF.Str("kCGWindowName"), kOwner = CF.Str("kCGWindowOwnerName"),
                   kBounds = CF.Str("kCGWindowBounds");
            try
            {
                array = CF.CGWindowListCopyWindowInfo(option, relativeTo);
                if (array == IntPtr.Zero) return result;
                nint count = CF.CFArrayGetCount(array);
                nuint dictType = CF.CFDictionaryGetTypeID();
                for (nint i = 0; i < count; i++)
                {
                    IntPtr dict = CF.CFArrayGetValueAtIndex(array, i);
                    if (dict == IntPtr.Zero || CF.CFGetTypeID(dict) != dictType) continue;
                    if (!CF.TryLong(CF.CFDictionaryGetValue(dict, kNumber), out long id)) continue;
                    CF.TryLong(CF.CFDictionaryGetValue(dict, kLayer), out long layer);
                    CF.TryLong(CF.CFDictionaryGetValue(dict, kPid), out long pid);
                    if (!CF.TryDouble(CF.CFDictionaryGetValue(dict, kAlpha), out double alpha)) alpha = 1;
                    IntPtr boundsDict = CF.CFDictionaryGetValue(dict, kBounds);
                    if (boundsDict == IntPtr.Zero || CF.CFGetTypeID(boundsDict) != dictType) continue;
                    if (!CF.CGRectMakeWithDictionaryRepresentation(boundsDict, out CGRect bounds)) continue;
                    string name = CF.ToString(CF.CFDictionaryGetValue(dict, kName)) ?? "";
                    string owner = CF.ToString(CF.CFDictionaryGetValue(dict, kOwner)) ?? "";
                    result.Add(new MacWindow((uint)id, (int)pid, (int)layer, alpha, name, owner, bounds));
                }
            }
            catch (Exception ex)
            {
                Log.Error("Listar janelas (macOS)", ex);
            }
            finally
            {
                CF.Release(array);
                CF.Release(kNumber); CF.Release(kLayer); CF.Release(kPid); CF.Release(kAlpha);
                CF.Release(kName); CF.Release(kOwner); CF.Release(kBounds);
            }
            return result;
        }

        /// <summary>An ordinary application window: normal layer, visible, with a real size.</summary>
        public static bool IsNormal(MacWindow w) => w.Layer == 0 && w.Alpha > 0 && w.Bounds.Width > 1 && w.Bounds.Height > 1;

        // ---- permission ----

        private static bool _accessRequested;

        public static bool HasCaptureAccess()
        {
            if (!OperatingSystem.IsMacOSVersionAtLeast(10, 15)) return true; // no permission existed before Catalina
            try { return CF.CGPreflightScreenCaptureAccess(); }
            catch (EntryPointNotFoundException) { return true; }
        }

        /// <summary>Shows the system prompt (once per run) that adds ShotMark to the Screen Recording list.</summary>
        public static void RequestCaptureAccessOnce()
        {
            if (_accessRequested) return;
            _accessRequested = true;
            try { CF.CGRequestScreenCaptureAccess(); }
            catch (Exception ex) { Log.Error("Pedir permissão de Gravação de Tela", ex); }
        }

        // ---- capture ----

        public static byte[] Capture(PixelRect area, bool includeCursor)
        {
            int width = Math.Max(1, area.Width), height = Math.Max(1, area.Height);
            var buffer = new byte[width * height * 4];
            var displays = MacDisplays.Current;
            CGRect points = displays.ToPoints(new PixelRect(area.X, area.Y, width, height));

            bool done = false;
            try
            {
                done = CaptureNative(buffer, width, height, points, area, displays, includeCursor);
            }
            catch (Exception ex)
            {
                Log.Error("Capturar a tela (CoreGraphics)", ex);
            }
            if (!done)
            {
                try
                {
                    done = CaptureWithTool(buffer, width, height, points, includeCursor);
                }
                catch (Exception ex)
                {
                    Log.Error("Capturar a tela (screencapture)", ex);
                }
            }

            if (!done)
                throw new ScreenCaptureException("O macOS não entregou a imagem da tela. Confira a permissão em Ajustes do Sistema › " +
                                                 "Privacidade e Segurança › Gravação de Tela e abra o ShotMark novamente.");

            // Opaque result, whatever the alpha of the picture.
            fixed (byte* p = buffer)
            {
                uint* px = (uint*)p;
                int n = width * height;
                for (int i = 0; i < n; i++) px[i] |= 0xFF000000u;
            }
            return buffer;
        }

        private static bool CaptureNative(byte[] buffer, int width, int height, CGRect points, PixelRect area, MacDisplays displays, bool includeCursor)
        {
            // Deprecated since macOS 14 (ScreenCaptureKit replaces it) but still exported and working for
            // apps holding the Screen Recording permission. kCGNullWindowID + OnScreenOnly = everything visible.
            IntPtr image = CF.CGWindowListCreateImage(points, CF.kCGWindowListOptionOnScreenOnly, 0, CF.kCGWindowImageBestResolution);
            if (image == IntPtr.Zero) return false;
            IntPtr space = IntPtr.Zero, context = IntPtr.Zero;
            try
            {
                int iw = (int)CF.CGImageGetWidth(image), ih = (int)CF.CGImageGetHeight(image);
                if (iw <= 0 || ih <= 0) return false;
                space = CF.CGColorSpaceCreateDeviceRGB();
                fixed (byte* p = buffer)
                {
                    // The first row of the buffer is the top row of the picture.
                    context = CF.CGBitmapContextCreate(p, (nuint)width, (nuint)height, 8, (nuint)(width * 4), space, CF.BgraOpaque);
                    if (context == IntPtr.Zero) return false;
                    bool wholeMultiple = width % iw == 0 && height % ih == 0;
                    CF.CGContextSetInterpolationQuality(context, wholeMultiple ? 1 : 3);
                    CF.CGContextDrawImage(context, new CGRect(0, 0, width, height), image);
                    if (includeCursor)
                    {
                        try { DrawCursor(context, height, area, displays); }
                        catch (Exception ex) { Log.Error("Desenhar o cursor na captura", ex); }
                    }
                }
                return true;
            }
            finally
            {
                if (context != IntPtr.Zero) CF.CGContextRelease(context);
                if (space != IntPtr.Zero) CF.CGColorSpaceRelease(space);
                CF.CGImageRelease(image);
            }
        }

        /// <summary>Draws the current system cursor (image and hot spot from NSCursor) into the capture.</summary>
        private static void DrawCursor(IntPtr context, int height, PixelRect area, MacDisplays displays)
        {
            using var pool = ObjC.Pool.Create();
            IntPtr cls = ObjC.Class("NSCursor");
            if (cls == IntPtr.Zero) return;
            IntPtr cursor = ObjC.Send(cls, ObjC.Sel("currentSystemCursor"));
            if (cursor == IntPtr.Zero) cursor = ObjC.Send(cls, ObjC.Sel("arrowCursor"));
            if (cursor == IntPtr.Zero) return;
            IntPtr nsImage = ObjC.Send(cursor, ObjC.Sel("image"));
            if (nsImage == IntPtr.Zero) return;
            CGPoint hot = ObjC.GetPoint(cursor, ObjC.Sel("hotSpot"));
            CGPoint size = ObjC.GetPoint(nsImage, ObjC.Sel("size")); // NSSize: same layout as CGPoint
            IntPtr cgImage = ObjC.Send(nsImage, ObjC.Sel("CGImageForProposedRect:context:hints:"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (cgImage == IntPtr.Zero || size.X <= 0 || size.Y <= 0) return;

            if (!TryCursorPoints(out CGPoint location)) return;
            double s = displays.Scale;
            double left = (location.X - hot.X) * s - area.X;
            double top = (location.Y - hot.Y) * s - area.Y;
            double w = size.X * s, h = size.Y * s;
            // Bitmap contexts have their origin at the bottom-left.
            CF.CGContextSetInterpolationQuality(context, 3);
            CF.CGContextDrawImage(context, new CGRect(left, height - top - h, w, h), cgImage);
        }

        /// <summary>Last resort: the system's own screencapture tool (same permission, slower).</summary>
        private static bool CaptureWithTool(byte[] buffer, int width, int height, CGRect points, bool includeCursor)
        {
            const string tool = "/usr/sbin/screencapture";
            if (!File.Exists(tool)) return false;
            string file = TempFolder.NewFile("captura", ".png");
            try
            {
                var psi = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add("-x");
                if (includeCursor) psi.ArgumentList.Add("-C");
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add("png");
                psi.ArgumentList.Add("-R");
                psi.ArgumentList.Add(FormattableString.Invariant(
                    $"{Math.Round(points.X)},{Math.Round(points.Y)},{Math.Round(points.Width)},{Math.Round(points.Height)}"));
                psi.ArgumentList.Add(file);
                using (var process = Process.Start(psi))
                {
                    if (process == null) return false;
                    if (!process.WaitForExit(8000))
                    {
                        try { process.Kill(); } catch (Exception) { /* already gone */ }
                        return false;
                    }
                }
                if (!File.Exists(file) || new FileInfo(file).Length == 0) return false;

                using var stream = File.OpenRead(file);
                using var bitmap = ImageUtil.Decode(stream);
                int sw = bitmap.PixelSize.Width, sh = bitmap.PixelSize.Height;
                byte[] source = ImageUtil.ToBgra(bitmap);
                if (sw <= 0 || sh <= 0 || source.Length < sw * sh * 4) return false;
                // Nearest-neighbour fit into the requested size (identical when the sizes match).
                fixed (byte* srcBytes = source)
                fixed (byte* dstBytes = buffer)
                {
                    uint* src = (uint*)srcBytes;
                    uint* dst = (uint*)dstBytes;
                    for (int y = 0; y < height; y++)
                    {
                        int sy = Math.Min(sh - 1, (int)((long)y * sh / height));
                        for (int x = 0; x < width; x++)
                        {
                            int sx = Math.Min(sw - 1, (int)((long)x * sw / width));
                            dst[y * width + x] = src[sy * sw + sx];
                        }
                    }
                }
                return true;
            }
            finally
            {
                try { File.Delete(file); } catch (Exception) { /* temp file */ }
            }
        }

        // ---- cursor & wheel ----

        public static bool TryCursorPoints(out CGPoint location)
        {
            location = default;
            IntPtr evt = CF.CGEventCreate(IntPtr.Zero);
            if (evt == IntPtr.Zero) return false;
            try
            {
                location = CF.CGEventGetLocation(evt);
                return true;
            }
            finally
            {
                CF.CFRelease(evt);
            }
        }

        public static void WarpCursor(CGPoint point)
        {
            CF.CGWarpMouseCursorPosition(point);
            // Warping suspends mouse movement for a moment; re-associating lifts that delay.
            CF.CGAssociateMouseAndMouseCursorPosition(1);
        }

        /// <summary>Lines per wheel notch, as the Windows default (WHEEL_DELTA = 3 lines).</summary>
        private const int LinesPerNotch = 3;

        public static void Scroll(int notchesDown)
        {
            if (notchesDown == 0) return;
            // kCGScrollEventUnitLine = 1; a positive wheel value scrolls up, so "down" is negative.
            IntPtr evt = CF.CGEventCreateScrollWheelEvent2(IntPtr.Zero, 1, 1, -notchesDown * LinesPerNotch, 0, 0);
            if (evt == IntPtr.Zero) return;
            try
            {
                CF.CGEventPost(0 /* kCGHIDEventTap */, evt);
            }
            finally
            {
                CF.CFRelease(evt);
            }
        }
    }
}
